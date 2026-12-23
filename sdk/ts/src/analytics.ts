import { projectArgs, scopedPath, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { AnalyticsRange, MetricsSummary, ProjectAnalytics } from './types-analytics.js';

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

  getAnalytics(options?: AnalyticsOptions): Promise<SdkResult<ProjectAnalytics>>;
  getAnalytics(projectId: string, options?: AnalyticsOptions): Promise<SdkResult<ProjectAnalytics>>;
  getAnalytics(projectOrOptions?: string | AnalyticsOptions, options?: AnalyticsOptions): Promise<SdkResult<ProjectAnalytics>> {
    const [projectId, resolved] = projectArgs(projectOrOptions, options);
    return this.#transport.json<ProjectAnalytics>({
      method: 'GET',
      path: scopedPath(projectId, 'analytics'),
      query: { range: resolved?.range, database: resolved?.database },
      options: resolved,
    });
  }

  getMetricsSummary(options?: MetricsSummaryOptions): Promise<SdkResult<MetricsSummary>>;
  getMetricsSummary(projectId: string, options?: MetricsSummaryOptions): Promise<SdkResult<MetricsSummary>>;
  getMetricsSummary(
    projectOrOptions?: string | MetricsSummaryOptions,
    options?: MetricsSummaryOptions,
  ): Promise<SdkResult<MetricsSummary>> {
    const [projectId, resolved] = projectArgs(projectOrOptions, options);
    return this.#transport.json<MetricsSummary>({
      method: 'GET',
      path: scopedPath(projectId, 'metrics', 'summary'),
      query: { range: resolved?.range },
      options: resolved,
    });
  }
}
