import type { ChannelListeners, ChannelSubscription, RealtimeChannels } from './channel-socket.js';
import type { RequestOptions, RequestPath, Transport } from './http.js';
import { invalid, jsonByteLength, resourcePath, withSuffix } from './queue-payload.js';
import { MAX_CHANNEL_FRAME_BYTES } from './channel-socket.js';
import { createSdkError, fail, type SdkResult } from './result.js';
import type { ChannelPublished } from './types-queues.js';

export class ChannelHandle<T = unknown, P = unknown> {
  readonly name: string;
  readonly #transport: Transport;
  readonly #path: RequestPath;
  readonly #realtime: () => RealtimeChannels;

  constructor(transport: Transport, channelsPath: RequestPath, name: string, realtime: () => RealtimeChannels) {
    this.#transport = transport;
    this.name = name;
    this.#path = resourcePath(channelsPath, 'channel', name);
    this.#realtime = realtime;
  }

  broadcast(event: string, data: T, options?: RequestOptions): Promise<SdkResult<ChannelPublished>> {
    if (event === '') {
      return Promise.resolve(fail(invalid('Channel event name must not be empty.')));
    }
    const size = jsonByteLength(data);
    if (size === null) {
      return Promise.resolve(fail(invalid('Channel data must be JSON-serializable.', 'invalid_document')));
    }
    if (size > MAX_CHANNEL_FRAME_BYTES) {
      return Promise.resolve(fail(createSdkError('invalid', 'frame_too_large', `Channel data is limited to ${MAX_CHANNEL_FRAME_BYTES} bytes.`)));
    }
    return this.#transport.json<ChannelPublished>({
      method: 'POST',
      path: withSuffix(this.#path, '/broadcast'),
      json: { event, data },
      options,
    });
  }

  subscribe(listeners?: ChannelListeners<T, P>): ChannelSubscription<T, P> {
    return this.#realtime().channel<T, P>(this.name, listeners);
  }
}
