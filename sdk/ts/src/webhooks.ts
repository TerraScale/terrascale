import { isRecord, scopedPath, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { unwrapPage } from './pagination.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type {
  CreatedWebhookResponse,
  CreateWebhookRequest,
  UpdateWebhookRequest,
  WebhookDeletedResponse,
  WebhookDeliveryInfo,
  WebhookInfo,
} from './types.js';
import type { Page } from './types-account.js';
import type { RotatedWebhookSecretResponse } from './types-data.js';

export interface ListDeliveriesOptions extends RequestOptions {
  readonly limit?: number;
  readonly before?: string | null;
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

  constructor(transport: Transport, projectId?: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
  }

  get projectInferred(): boolean {
    return this.projectId === '';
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
    return this.#transport.json<WebhookDeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#path(webhookId), options });
  }

  test(webhookId: string, options?: RequestOptions): Promise<SdkResult<WebhookDeliveryInfo>> {
    return this.#transport.json<WebhookDeliveryInfo>({ method: 'POST', path: this.#path(webhookId, 'test'), options });
  }

  listDeliveries(webhookId: string, options?: ListDeliveriesOptions): Promise<SdkResult<WebhookDeliveryInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path(webhookId, 'deliveries'), query: deliveriesQuery(options), options })
      .then((result) => unwrapArray<WebhookDeliveryInfo>(result, 'deliveries'));
  }

  listDeliveriesPage(webhookId: string, options?: ListDeliveriesOptions): Promise<SdkResult<Page<WebhookDeliveryInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path(webhookId, 'deliveries'), query: deliveriesQuery(options), options })
      .then((result) => unwrapPage<WebhookDeliveryInfo>(result, 'deliveries'));
  }

  rotateSecret(webhookId: string, options?: RequestOptions): Promise<SdkResult<RotatedWebhookSecretResponse>> {
    return this.#transport.json<RotatedWebhookSecretResponse>({
      method: 'POST',
      path: this.#path(webhookId, 'rotate-secret'),
      options,
    });
  }

  redeliver(webhookId: string, deliveryId: string, options?: RequestOptions): Promise<SdkResult<WebhookDeliveryInfo>> {
    return this.#transport.json<WebhookDeliveryInfo>({
      method: 'POST',
      path: this.#path(webhookId, 'deliveries', deliveryId, 'redeliver'),
      options,
    });
  }

  #path(...rest: readonly string[]): RequestPath {
    return scopedPath(this.projectId, 'webhooks', ...rest);
  }
}

function deliveriesQuery(options: ListDeliveriesOptions | undefined): Readonly<Record<string, string | undefined>> {
  const before = options?.before;
  return {
    limit: String(options?.limit ?? 50),
    before: before === undefined || before === null || before === '' ? undefined : before,
  };
}
