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
import {
  canAutoBatchOptions,
  closedQueueResult,
  getDefaultQueueAutoBatch,
  getQueueBatcher,
} from './queue-batcher.js';
import { consumeQueue, type QueueConsumeOptions, type QueueConsumeSummary, type QueueHandler } from './queue-consume.js';
import { fail, ok, type SdkResult } from './result.js';
import type {
  QueueAckBatchResponse,
  QueueReleaseResponse,
  QueueBatchMessage,
  QueueConfiguration,
  QueueDeletedResponse,
  QueueDelivery,
  QueueErrorsResponse,
  QueueLeaseRef,
  QueueMessageInfo,
  QueueMessagesResponse,
  QueueMessageState,
  QueueMetricsRange,
  QueueMetricsResponse,
  QueueMutation,
  QueuePurgeDead,
  QueuePurgeResponse,
  QueuePurgeState,
  QueueReplayRequest,
  QueueReplayResponse,
  QueueSendOptions,
  QueueSent,
  QueueStats,
} from './types-queues.js';

export interface NativeQueueOptions {
  readonly autoBatch?: boolean;
}

export interface QueueMetricsOptions extends RequestOptions {
  readonly range?: QueueMetricsRange;
}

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
const METRIC_RANGES = new Set<string>(['1h', '24h', '7d', '30d']);

export interface QueueExchange<T = unknown> {
  readonly messages: QueueMessage<T>[];
  readonly acknowledged?: number;
  readonly lost?: readonly string[];
}

function leaseRefsJson(messages: readonly QueueLeaseRef[]): string | null {
  const items: string[] = [];
  for (let i = 0; i < messages.length; i++) {
    const m = messages[i]!;
    if (m.id === '' || m.lease === '') {
      return null;
    }
    items.push(`{"id":${jsonStringLiteral(m.id)},"lease":${jsonStringLiteral(m.lease)}}`);
  }
  return `[${items.join(',')}]`;
}

class BoundQueueMessage<T> implements QueueMessage<T> {
  readonly #queue: NativeQueueHandle<T>;
  readonly id: string;
  readonly lease: string;
  readonly body: T;
  readonly group?: string | null;
  readonly tenant?: string | null;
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
    if (delivery.tenant !== undefined) {
      this.tenant = delivery.tenant;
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
  readonly #releasePath: RequestPath;
  readonly #retryPath: RequestPath;
  readonly #extendPath: RequestPath;
  readonly #autoBatch: boolean;

  constructor(transport: Transport, queuesPath: RequestPath, name: string, options?: NativeQueueOptions) {
    this.#transport = transport;
    this.name = name;
    this.#autoBatch = options?.autoBatch ?? getDefaultQueueAutoBatch(transport);
    const base = resourcePath(queuesPath, 'queue', name);
    this.#path = base;
    this.#sendPath = withSuffix(base, '/send');
    this.#batchPath = withSuffix(base, '/batch');
    this.#receivePath = withSuffix(base, '/receive');
    this.#ackPath = withSuffix(base, '/ack');
    this.#ackBatchPath = withSuffix(base, '/ack/batch');
    this.#releasePath = withSuffix(base, '/release');
    this.#retryPath = withSuffix(base, '/retry');
    this.#extendPath = withSuffix(base, '/extend');
  }

  get path(): RequestPath {
    return this.#path;
  }

  get(options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.#transport.json<QueueStats>({ method: 'GET', path: this.#path, options });
  }

  getWithDeadReasons(options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.#transport.json<QueueStats>({ method: 'GET', path: this.#path, query: { deadReasons: 'true' }, options });
  }

  send(body: T, options?: QueueSendRequestOptions): Promise<SdkResult<QueueSent>> {
    const serialized = serializeSendPayload(body, options);
    if (!serialized.ok) {
      return Promise.resolve(serialized);
    }
    if (this.#autoBatch && typeof this.#path === 'string' && canAutoBatchOptions(options)) {
      const batcher = getQueueBatcher(this.#transport, this.#path, this.#sendPath, this.#batchPath, this.#ackPath, this.#ackBatchPath);
      if (batcher === null) {
        return closedQueueResult<QueueSent>();
      }
      return batcher.enqueueSend(serialized.data.json, serialized.data.idempotent, options?.signal);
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
    const result = await this.ackAndReceive([], options);
    return result.ok ? ok(result.data.messages) : result;
  }

  async ackAndReceive(messages: readonly QueueLeaseRef[], options?: QueueReceiveOptions): Promise<SdkResult<QueueExchange<T>>> {
    const problem =
      intInRange('limit', options?.limit, 1, MAX_QUEUE_RECEIVE) ??
      intInRange('waitMs', options?.waitMs, 0, MAX_QUEUE_WAIT_MS) ??
      intInRange('visibilitySeconds', options?.visibilitySeconds, 1, MAX_VISIBILITY_SECONDS);
    if (problem !== null) {
      return fail(problem);
    }
    if (messages.length > MAX_QUEUE_BATCH) {
      return fail(invalid(`A queue ack batch holds at most ${MAX_QUEUE_BATCH} messages.`));
    }
    const waitMs = options?.waitMs;
    const fields: string[] = [];
    if (options?.limit !== undefined) {
      fields.push(`"limit":${options.limit}`);
    }
    if (waitMs !== undefined) {
      fields.push(`"waitMs":${waitMs}`);
    }
    if (options?.visibilitySeconds !== undefined) {
      fields.push(`"visibilitySeconds":${options.visibilitySeconds}`);
    }
    if (messages.length > 0) {
      const acks = leaseRefsJson(messages);
      if (acks === null) {
        return fail(invalid('A queue message id and lease are required.'));
      }
      fields.push(`"ack":${acks}`);
    }
    const requestOptions: RequestOptions | undefined =
      waitMs !== undefined && waitMs > 0 && options?.timeoutMs === undefined
        ? { ...options, timeoutMs: waitMs + RECEIVE_TIMEOUT_MARGIN_MS }
        : options;
    const result = await this.#transport.fastPostJson<unknown>(this.#receivePath, `{${fields.join(',')}}`, false, requestOptions);
    if (!result.ok) {
      return result;
    }
    const data = result.data;
    if (!isRecord(data) || !Array.isArray(data['messages'])) {
      return fail(invalid('Expected a JSON object with a "messages" array.', 'parse_error'));
    }
    const raw = data['messages'] as QueueDelivery<T>[];
    const received = new Array<QueueMessage<T>>(raw.length);
    for (let i = 0; i < raw.length; i++) {
      received[i] = new BoundQueueMessage(this, raw[i]!);
    }
    return ok({
      messages: received,
      ...(typeof data['acknowledged'] === 'number' ? { acknowledged: data['acknowledged'] } : {}),
      ...(Array.isArray(data['lost']) ? { lost: data['lost'] as string[] } : {}),
    });
  }

  ack(message: QueueLeaseRef, options?: RequestOptions): Promise<SdkResult<QueueMutation>> {
    if (message.id === '' || message.lease === '') {
      return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
    }
    const json = `{"id":${jsonStringLiteral(message.id)},"lease":${jsonStringLiteral(message.lease)}}`;
    if (this.#autoBatch && typeof this.#path === 'string' && canAutoBatchOptions(options)) {
      const batcher = getQueueBatcher(this.#transport, this.#path, this.#sendPath, this.#batchPath, this.#ackPath, this.#ackBatchPath);
      if (batcher === null) {
        return closedQueueResult<QueueMutation>();
      }
      return batcher.enqueueAck(message.id, message.lease, json, options?.signal);
    }
    return this.#transport.fastPostJson<QueueMutation>(this.#ackPath, json, false, options);
  }

  ackBatch(messages: readonly QueueLeaseRef[], options?: RequestOptions): Promise<SdkResult<QueueAckBatchResponse>> {
    return this.#settleMany<QueueAckBatchResponse>(this.#ackBatchPath, messages, options);
  }

  release(messages: readonly QueueLeaseRef[], options?: RequestOptions): Promise<SdkResult<QueueReleaseResponse>> {
    return this.#settleMany<QueueReleaseResponse>(this.#releasePath, messages, options);
  }

  #settleMany<R>(path: RequestPath, messages: readonly QueueLeaseRef[], options?: RequestOptions): Promise<SdkResult<R>> {
    if (messages.length === 0 || messages.length > MAX_QUEUE_BATCH) {
      return Promise.resolve(fail(invalid(`One call takes 1 to ${MAX_QUEUE_BATCH} messages.`)));
    }
    const json = leaseRefsJson(messages);
    return json === null
      ? Promise.resolve(fail(invalid('A queue message id and lease are required.')))
      : this.#transport.fastPostJson<R>(path, `{"messages":${json}}`, false, options);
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
      json: configuration,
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
        ...(options?.cursor === undefined || options.cursor === '' ? {} : { cursor: options.cursor }),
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

  cancel(id: string, options?: RequestOptions): Promise<SdkResult<QueueMutation>> {
    if (id === '') {
      return Promise.resolve(fail(invalid('Message id must not be empty.')));
    }
    return this.#transport.json<QueueMutation>({
      method: 'DELETE',
      path: withSuffix(this.#path, `/messages/${encodeURIComponent(id)}`),
      options,
    });
  }

  pause(options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.configure({ paused: true }, options);
  }

  resume(options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.configure({ paused: false }, options);
  }

  replay(request: string | QueueReplayRequest, options?: RequestOptions): Promise<SdkResult<QueueReplayResponse>> {
    const body: QueueReplayRequest = typeof request === 'string' ? { id: request } : request;
    const hasId = 'id' in body && body.id !== undefined;
    const hasIds = 'ids' in body && body.ids !== undefined;
    const hasAll = 'all' in body && body.all === true;
    const modes = (hasId ? 1 : 0) + (hasIds ? 1 : 0) + (hasAll ? 1 : 0);
    if (modes !== 1) {
      return Promise.resolve(fail(invalid('Supply exactly one of id, ids or all: true.')));
    }
    let payload: QueueReplayRequest;
    if (hasId) {
      const id = (body as { readonly id: string }).id;
      if (typeof id !== 'string' || id === '') {
        return Promise.resolve(fail(invalid('Message id must not be empty.')));
      }
      payload = { id };
    } else if (hasIds) {
      const ids = (body as { readonly ids: readonly string[] }).ids;
      if (!Array.isArray(ids) || ids.length === 0 || ids.length > MAX_QUEUE_REPLAY_IDS) {
        return Promise.resolve(fail(invalid(`ids must contain 1 to ${MAX_QUEUE_REPLAY_IDS} message IDs.`)));
      }
      for (let i = 0; i < ids.length; i++) {
        if (typeof ids[i] !== 'string' || ids[i] === '') {
          return Promise.resolve(fail(invalid('Each message id in ids must be a non-empty string.')));
        }
      }
      payload = { ids };
    } else {
      payload = { all: true };
    }
    return this.#transport.json<QueueReplayResponse>({
      method: 'POST',
      path: withSuffix(this.#path, '/replay'),
      json: payload,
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

  purgeDead(request: QueuePurgeDead, options?: RequestOptions): Promise<SdkResult<QueuePurgeResponse>> {
    const { olderThanSeconds, limit } = request;
    if (!Number.isInteger(olderThanSeconds) || olderThanSeconds < 1 || olderThanSeconds > 366 * 86_400) {
      return Promise.resolve(fail(invalid('olderThanSeconds must be between 1 and 31622400.')));
    }
    if (limit !== undefined && (!Number.isInteger(limit) || limit < 1 || limit > 100_000)) {
      return Promise.resolve(fail(invalid('limit must be between 1 and 100000.')));
    }
    return this.#transport.json<QueuePurgeResponse>({
      method: 'POST',
      path: withSuffix(this.#path, '/purge'),
      json: { state: 'dead', olderThanSeconds, limit },
      options,
    });
  }

  metrics(options?: QueueMetricsOptions): Promise<SdkResult<QueueMetricsResponse>> {
    const range = options?.range;
    if (range !== undefined && !METRIC_RANGES.has(range)) {
      return Promise.resolve(fail(invalid('range must be one of 1h, 24h, 7d or 30d.')));
    }
    return this.#transport.json<QueueMetricsResponse>({
      method: 'GET',
      path: withSuffix(this.#path, '/metrics'),
      query: range === undefined ? undefined : { range },
      options,
    });
  }

  errors(options?: RequestOptions): Promise<SdkResult<QueueErrorsResponse>> {
    return this.#transport.json<QueueErrorsResponse>({
      method: 'GET',
      path: withSuffix(this.#path, '/errors'),
      options,
    });
  }

  consume(handler: QueueHandler<T>, options?: QueueConsumeOptions): Promise<SdkResult<QueueConsumeSummary>> {
    return consumeQueue(this, handler, options);
  }
}
