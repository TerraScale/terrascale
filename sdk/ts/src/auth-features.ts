import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { createSdkError, fail, type SdkResult } from './result.js';

export interface FeatureOverride {
  readonly tenantId: string;
  readonly enabled: boolean;
}

export interface FeatureGate {
  readonly key: string;
  readonly enabled: boolean;
  readonly overrides: readonly FeatureOverride[];
}

export type FeatureSource = 'tenant' | 'default' | 'missing';

export interface FeatureEvaluation {
  readonly key: string;
  readonly enabled: boolean;
  readonly source: FeatureSource;
}

type FeatureChange =
  | { readonly method: 'PUT'; readonly json: { readonly enabled: boolean; readonly tenantId?: string } }
  | { readonly method: 'DELETE'; readonly query: { readonly tenantId?: string } };

export class FeatureGatesClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId;
  }

  list(options?: RequestOptions): Promise<SdkResult<FeatureGate[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', this.projectId, 'auth', 'features'), options })
      .then((result) => unwrapItems<FeatureGate>(result));
  }

  evaluate(key: string, tenantId?: string, options?: RequestOptions): Promise<SdkResult<FeatureEvaluation>> {
    return this.#transport.json<FeatureEvaluation>({
      method: 'GET',
      path: pathOf('projects', this.projectId, 'auth', 'features', key),
      query: { tenantId },
      options,
    });
  }

  setDefault(key: string, enabled: boolean, options?: RequestOptions): Promise<SdkResult<void>> {
    return this.#change(key, { method: 'PUT', json: { enabled } }, options);
  }

  setOverride(key: string, tenantId: string, enabled: boolean, options?: RequestOptions): Promise<SdkResult<void>> {
    return this.#change(key, { method: 'PUT', json: { enabled, tenantId } }, options);
  }

  removeOverride(key: string, tenantId: string, options?: RequestOptions): Promise<SdkResult<void>> {
    return this.#change(key, { method: 'DELETE', query: { tenantId } }, options);
  }

  delete(key: string, options?: RequestOptions): Promise<SdkResult<void>> {
    return this.#change(key, { method: 'DELETE', query: {} }, options);
  }

  async #change(key: string, change: FeatureChange, options?: RequestOptions): Promise<SdkResult<void>> {
    const scope = change.method === 'PUT' ? change.json : change.query;
    if ('tenantId' in scope && typeof scope.tenantId !== 'string') {
      return fail(createSdkError('invalid', 'validation_error', 'An override requires a tenant ID.'));
    }
    return this.#transport.noContent({
      ...change,
      path: pathOf('projects', this.projectId, 'auth', 'features', key),
      idempotent: true,
      options,
    });
  }
}
