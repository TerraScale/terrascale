import { projectArgs, scopedPath, unwrapItems, type RequestOptions, type Transport } from './http.js';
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
import type { AccountUsage, RequestBudget, SetRequestBudget, SetStorageBudget, StorageBudget } from './types-account.js';

export class BillingClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  plans(options?: RequestOptions): Promise<SdkResult<BillingPlan[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/billing/plans', options })
      .then((result) => unwrapItems<BillingPlan>(result));
  }

  subscription(options?: RequestOptions): Promise<SdkResult<BillingSubscription>> {
    return this.#transport.json<BillingSubscription>({ method: 'GET', path: '/billing/subscription', options });
  }

  checkout(input: CheckoutRequest, options?: RequestOptions): Promise<SdkResult<CheckoutSession>> {
    return this.#transport.json<CheckoutSession>({
      method: 'POST',
      path: '/billing/checkout',
      json: { planSlug: input.planSlug, successUrl: input.successUrl, cancelUrl: input.cancelUrl },
      options,
    });
  }

  portal(input: BillingPortalRequest, options?: RequestOptions): Promise<SdkResult<BillingPortalSession>> {
    return this.#transport.json<BillingPortalSession>({
      method: 'POST',
      path: '/billing/portal',
      json: { returnUrl: input.returnUrl },
      options,
    });
  }

  setRequestBudget(input: SetRequestBudget, options?: RequestOptions): Promise<SdkResult<RequestBudget>> {
    const { period, planSlug, rateCentsPerMillion, capCents } = input;
    return this.#transport.json<RequestBudget>({
      method: 'POST',
      path: '/billing/request-budget',
      json: { period, planSlug, rateCentsPerMillion, capCents },
      options,
    });
  }

  setStorageBudget(input: SetStorageBudget, options?: RequestOptions): Promise<SdkResult<StorageBudget>> {
    const { planSlug, rateCentsPerGiBMonth, extraGiB } = input;
    return this.#transport.json<StorageBudget>({
      method: 'POST',
      path: '/billing/storage-budget',
      json: { planSlug, rateCentsPerGiBMonth, extraGiB },
      options,
    });
  }

  getAccountUsage(options?: RequestOptions): Promise<SdkResult<AccountUsage>> {
    return this.#transport.json<AccountUsage>({ method: 'GET', path: '/billing/usage', options });
  }

  usage(options?: RequestOptions): Promise<SdkResult<ProjectUsage>>;
  usage(projectId: string, options?: RequestOptions): Promise<SdkResult<ProjectUsage>>;
  usage(projectOrOptions?: string | RequestOptions, options?: RequestOptions): Promise<SdkResult<ProjectUsage>> {
    const [projectId, resolved] = projectArgs(projectOrOptions, options);
    return this.#transport.json<ProjectUsage>({ method: 'GET', path: scopedPath(projectId, 'usage'), options: resolved });
  }
}
