import { scopedPath, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';

export interface CallFunctionOptions extends RequestOptions {
  readonly environment?: string;
  readonly idempotencyKey?: string;
}

export class FunctionsClient {
  readonly #transport: Transport;
  readonly #projectId: string | undefined;

  constructor(transport: Transport, projectId?: string) {
    this.#transport = transport;
    this.#projectId = projectId;
  }

  call<R = unknown>(
    fn: string,
    handler: string,
    args?: unknown,
    options?: CallFunctionOptions,
  ): Promise<SdkResult<R>> {
    const path = scopedPath(this.#projectId, 'functions', fn, 'handlers', handler, 'call');
    const headers = new Headers(options?.headers);
    if (options?.idempotencyKey !== undefined && options.idempotencyKey !== '') {
      headers.set('Idempotency-Key', options.idempotencyKey);
    }
    const query = options?.environment ? { environment: options.environment } : undefined;
    return this.#transport.json<R>({
      method: 'POST',
      path,
      query,
      json: args === undefined ? null : args,
      options: options === undefined ? undefined : { ...options, headers },
    });
  }
}
