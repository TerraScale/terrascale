import { pathOf, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { AnalyticsRange, MetricsSummary, ProjectAnalytics } from './types.js';

export interface AnalyticsOptions extends RequestOptions {
  readonly range?: AnalyticsRange;
  readonly database?: string;
}

export interface MetricsSummaryOptions extends RequestOptions {
  readonly range?: AnalyticsRange;
}

export class AnalyticsClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  getAnalytics(projectId: string, options?: AnalyticsOptions): Promise<SdkResult<ProjectAnalytics>> {
    return this.#transport.json<ProjectAnalytics>({
      method: 'GET',
      path: pathOf('projects', projectId, 'analytics'),
      query: { range: options?.range ?? '24h', database: options?.database },
      options,
    });
  }

  getMetricsSummary(projectId: string, options?: MetricsSummaryOptions): Promise<SdkResult<MetricsSummary>> {
    return this.#transport.json<MetricsSummary>({
      method: 'GET',
      path: pathOf('projects', projectId, 'metrics', 'summary'),
      query: { range: options?.range ?? '24h' },
      options,
    });
  }
}
