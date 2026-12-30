import { isRecord, type RequestOptions, type RequestPath, type Transport } from './http.js';
import type { NativeQueueHandle } from './queue.js';
import { invalid, MAX_TOPIC_BATCH, resourcePath, serializeSendPayload, withSuffix } from './queue-payload.js';
import { fail, ok, type SdkResult } from './result.js';
import type { QueueBatchMessage, QueueSendOptions, QueueStats, QueueTopic, TopicFilter, TopicPublished } from './types-queues.js';

export interface TopicPublishOptions extends QueueSendOptions, RequestOptions {}

export interface TopicSubscribeOptions extends RequestOptions {
  readonly filter?: TopicFilter;
}

export class TopicHandle<T = unknown> {
  readonly name: string;
  readonly #transport: Transport;
  readonly #path: RequestPath;

  constructor(transport: Transport, topicsPath: RequestPath, name: string) {
    this.#transport = transport;
    this.name = name;
    this.#path = resourcePath(topicsPath, 'topic', name);
  }

  get(options?: RequestOptions): Promise<SdkResult<QueueTopic>> {
    return this.#transport.json<QueueTopic>({ method: 'GET', path: this.#path, options });
  }

  publish(body: T, options?: TopicPublishOptions): Promise<SdkResult<TopicPublished>> {
    const payload = serializeSendPayload(body, options);
    return payload.ok
      ? this.#transport.fastPostJson<TopicPublished>(withSuffix(this.#path, '/publish'), payload.data.json, payload.data.idempotent, options)
      : Promise.resolve(payload);
  }

  async publishBatch(messages: readonly QueueBatchMessage<T>[], options?: RequestOptions): Promise<SdkResult<readonly TopicPublished[]>> {
    if (messages.length === 0 || messages.length > MAX_TOPIC_BATCH) {
      return fail(invalid(`A topic batch holds 1 to ${MAX_TOPIC_BATCH} messages.`));
    }
    const items: string[] = [];
    let idempotent = true;
    for (const message of messages) {
      const payload = serializeSendPayload(message.body, message);
      if (!payload.ok) {
        return payload;
      }
      idempotent &&= payload.data.idempotent;
      items.push(payload.data.json);
    }
    const result = await this.#transport.fastPostJson<unknown>(withSuffix(this.#path, '/batch'), `{"messages":[${items.join(',')}]}`, idempotent, options);
    if (!result.ok) {
      return result;
    }
    return isRecord(result.data) && Array.isArray(result.data['messages'])
      ? ok(result.data['messages'] as TopicPublished[])
      : fail(invalid('Expected a JSON object with a "messages" array.', 'parse_error'));
  }

  subscribe(queue: string | NativeQueueHandle<T>, options?: TopicSubscribeOptions): Promise<SdkResult<QueueStats>> {
    return this.#transport.json<QueueStats>({
      method: 'PUT',
      path: this.#queuePath(queue),
      json: options?.filter === undefined ? {} : { filter: options.filter },
      idempotent: true,
      options,
    });
  }

  unsubscribe(queue: string | NativeQueueHandle<T>, options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.#transport.json<QueueStats>({ method: 'DELETE', path: this.#queuePath(queue), options });
  }

  #queuePath(queue: string | NativeQueueHandle<T>): RequestPath {
    return resourcePath(withSuffix(this.#path, '/queues'), 'queue', typeof queue === 'string' ? queue : queue.name);
  }
}
