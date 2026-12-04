import { pathOf, unwrapItemsOrArray, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type {
  BillingPlan,
  BillingPortalRequest,
  BillingPortalSession,
  BillingSubscription,
  CheckoutRequest,
  CheckoutSession,
  ProjectUsage,
} from './types.js';

export class BillingClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  plans(options?: RequestOptions): Promise<SdkResult<BillingPlan[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/billing/plans', options })
      .then((result) => unwrapItemsOrArray<BillingPlan>(result));
  }

  subscription(options?: RequestOptions): Promise<SdkResult<BillingSubscription>> {
    return this.#transport.json<BillingSubscription>({ method: 'GET', path: '/billing/subscription', options });
  }

  checkout(input: CheckoutRequest = {}, options?: RequestOptions): Promise<SdkResult<CheckoutSession>> {
    return this.#transport.json<CheckoutSession>({ method: 'POST', path: '/billing/checkout', json: input, options });
  }

  portal(input: BillingPortalRequest = {}, options?: RequestOptions): Promise<SdkResult<BillingPortalSession>> {
    return this.#transport.json<BillingPortalSession>({ method: 'POST', path: '/billing/portal', json: input, options });
  }

  usage(projectId: string, options?: RequestOptions): Promise<SdkResult<ProjectUsage>> {
    return this.#transport.json<ProjectUsage>({ method: 'GET', path: pathOf('projects', projectId, 'usage'), options });
  }
}
