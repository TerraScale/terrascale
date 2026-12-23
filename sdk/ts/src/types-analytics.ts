export type AnalyticsRange = '1h' | '24h' | '7d' | '30d';

export interface LatencySummary {
  readonly p50: number;
  readonly p95: number;
  readonly p99: number;
  readonly avg: number;
  readonly maxMs?: number;
  readonly samples?: number;
}

export interface AnalyticsTotals {
  readonly requests: number;
  readonly status2xx: number;
  readonly status4xx: number;
  readonly status5xx: number;
  readonly errorRate: number;
  readonly bytesIn: number;
  readonly bytesOut: number;
  readonly latencyMs: LatencySummary;
  readonly clientClosed?: number;
}

export interface AnalyticsBucket {
  readonly bucketStart: string;
  readonly requests: number;
  readonly errors: number;
  readonly bytesIn: number;
  readonly bytesOut: number;
  readonly p50Ms: number;
  readonly p95Ms: number;
  readonly p99Ms: number;
  readonly status2xx?: number;
  readonly status4xx?: number;
  readonly status5xx?: number;
  readonly clientClosed?: number;
  readonly latencySamples?: number;
}

export interface AnalyticsEndpointStat {
  readonly endpointGroup: string;
  readonly requests: number;
  readonly errors: number;
  readonly p95Ms: number;
  readonly bytesOut: number;
  readonly latencySamples?: number;
  readonly avgMs?: number;
}

export type AnalyticsRouteKind = "route" | "unknown_address" | "unsupported_method" | "not_recorded" | "retired" | "summarized";

export interface AnalyticsRouteStat {
  readonly kind: AnalyticsRouteKind | (string & {});
  readonly name: string;
  readonly method?: string | null;
  readonly route?: string | null;
  readonly area?: string | null;
  readonly endpointGroup: string;
  readonly requests: number;
  readonly errors: number;
  readonly p95Ms: number;
  readonly avgMs: number;
  readonly latencySamples: number;
  readonly bytesOut: number;
  readonly recordedFrom?: string | null;
}

export interface AnalyticsStorage {
  readonly hotDbBytes: number;
  readonly coldDbBytes: number;
  readonly blobBytes: number;
  readonly totalBytes: number;
}

export interface ProjectAnalytics {
  readonly projectId: string;
  readonly range: AnalyticsRange | (string & {});
  readonly database?: string | null;
  readonly totals: AnalyticsTotals;
  readonly series: readonly AnalyticsBucket[];
  readonly endpoints: readonly AnalyticsEndpointStat[];
  readonly routes?: readonly AnalyticsRouteStat[];
  readonly storage: AnalyticsStorage;
}

export interface MetricsSummary {
  readonly projectId: string;
  readonly range: AnalyticsRange | (string & {});
  readonly requests: number;
  readonly errors: number;
  readonly errorRate: number;
  readonly p50Ms: number;
  readonly p95Ms: number;
  readonly p99Ms: number;
  readonly bytesIn: number;
  readonly bytesOut: number;
  readonly hotDbBytes: number;
  readonly coldDbBytes: number;
  readonly blobBytes: number;
  readonly clientClosed?: number;
  readonly latencySamples?: number;
}
