import { isRecord, pathOf, type RequestOptions, type Transport } from './http.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type {
  CreatedWebhookResponse,
  CreateWebhookRequest,
  UpdateWebhookRequest,
  WebhookDeletedResponse,
  WebhookDeliveryInfo,
  WebhookInfo,
} from './types.js';

export interface ListDeliveriesOptions extends RequestOptions {
  readonly limit?: number;
}

function unwrapArray<T>(result: SdkResult<unknown>, key: string): SdkResult<T[]> {
  if (!result.ok) {
    return result;
  }
  const body = result.data;
  if (isRecord(body) && Array.isArray(body[key])) {
    return ok(body[key] as T[]);
  }
  return fail(createSdkError('parse', 'parse_error', `Expected a JSON object with a "${key}" array.`, null, body));
}

export class WebhooksClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId;
  }

  create(input: CreateWebhookRequest, options?: RequestOptions): Promise<SdkResult<CreatedWebhookResponse>> {
    return this.#transport.json<CreatedWebhookResponse>({
      method: 'POST',
      path: this.#path(),
      json: {
        url: input.url,
        events: [...input.events],
        ...(input.description === undefined ? {} : { description: input.description }),
        ...(input.enabled === undefined ? {} : { enabled: input.enabled }),
      },
      options,
    });
  }

  list(options?: RequestOptions): Promise<SdkResult<WebhookInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path(), options })
      .then((result) => unwrapArray<WebhookInfo>(result, 'webhooks'));
  }

  get(webhookId: string, options?: RequestOptions): Promise<SdkResult<WebhookInfo>> {
    return this.#transport.json<WebhookInfo>({ method: 'GET', path: this.#path(webhookId), options });
  }

  update(webhookId: string, input: UpdateWebhookRequest, options?: RequestOptions): Promise<SdkResult<WebhookInfo>> {
    return this.#transport.json<WebhookInfo>({
      method: 'PATCH',
      path: this.#path(webhookId),
      json: {
        ...(input.url === undefined ? {} : { url: input.url }),
        ...(input.events === undefined ? {} : { events: [...input.events] }),
        ...(input.enabled === undefined ? {} : { enabled: input.enabled }),
        ...(input.description === undefined ? {} : { description: input.description }),
      },
      options,
    });
  }

  delete(webhookId: string, options?: RequestOptions): Promise<SdkResult<WebhookDeletedResponse>> {
    return this.#transport.json<WebhookDeletedResponse>({ method: 'DELETE', path: this.#path(webhookId), options });
  }

  test(webhookId: string, options?: RequestOptions): Promise<SdkResult<WebhookDeliveryInfo>> {
    return this.#transport.json<WebhookDeliveryInfo>({ method: 'POST', path: this.#path(webhookId, 'test'), options });
  }

  listDeliveries(webhookId: string, options?: ListDeliveriesOptions): Promise<SdkResult<WebhookDeliveryInfo[]>> {
    return this.#transport
      .json<unknown>({
        method: 'GET',
        path: this.#path(webhookId, 'deliveries'),
        query: { limit: String(options?.limit ?? 50) },
        options,
      })
      .then((result) => unwrapArray<WebhookDeliveryInfo>(result, 'deliveries'));
  }

  #path(...rest: readonly string[]): string {
    return pathOf('projects', this.projectId, 'webhooks', ...rest);
  }
}
