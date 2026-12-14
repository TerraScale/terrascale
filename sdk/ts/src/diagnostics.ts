export const CF_CACHE_STATUS_HEADER = 'cf-cache-status';

export const DEFAULT_ESTIMATED_COST_PER_MILLION_REQUESTS_CENTS = null;

export type CfCacheStatus =
  | 'HIT'
  | 'MISS'
  | 'EXPIRED'
  | 'STALE'
  | 'BYPASS'
  | 'REVALIDATED'
  | 'UPDATING'
  | 'DYNAMIC'
  | 'NONE'
  | 'UNKNOWN';

export type ReadDiagnosticEvent =
  | {
      readonly kind: 'batch';
      readonly collection: string;
      readonly callers: number;
      readonly uniqueIds: number;
      readonly chunks: number;
      readonly requestsAvoided: number;
      readonly coalesced: number;
    }
  | {
      readonly kind: 'coalesce';
      readonly source: 'batch' | 'in_flight';
      readonly path: string;
      readonly requestsAvoided: number;
    }
  | {
      readonly kind: 'cache_hit';
      readonly path: string;
      readonly stale: boolean;
      readonly bytesSaved: number;
    }
  | {
      readonly kind: 'cache_revalidate';
      readonly path: string;
      readonly notModified: boolean;
      readonly bytesSaved: number;
    }
  | {
      readonly kind: 'cache_miss';
      readonly path: string;
    }
  | {
      readonly kind: 'cache_write';
      readonly path: string;
      readonly bytes: number;
    }
  | {
      readonly kind: 'cache_invalidate';
      readonly scope: string;
      readonly removed: number;
    }
  | {
      readonly kind: 'cache_auth_purge';
      readonly reason: 'revoked' | 'logout' | 'manual';
      readonly removed: number;
    }
  | {
      readonly kind: 'cf_response';
      readonly path: string;
      readonly status: CfCacheStatus | null;
      readonly confirmedHit: boolean;
    };

export interface ReadDiagnosticsOptions {
  readonly costPerMillionRequestsCents?: number | null | undefined;
  readonly onEvent?: ((event: ReadDiagnosticEvent) => void) | undefined;
}

export interface ReadDiagnosticsCounts {
  readonly logicalReads: number;
  readonly readRequestsSent: number;
  readonly batchedReadCalls: number;
  readonly batchExecutions: number;
  readonly requestsAvoidedByBatching: number;
  readonly requestsAvoidedByCoalescing: number;
  readonly localCacheHits: number;
  readonly localCacheStaleHits: number;
  readonly localCacheRevalidations: number;
  readonly localCacheNotModified: number;
  readonly localCacheMisses: number;
  readonly localCacheWrites: number;
  readonly localCacheInvalidations: number;
  readonly localCacheAuthPurges: number;
  readonly cfCacheHits: number;
  readonly cfCacheStale: number;
  readonly cfCacheRevalidated: number;
  readonly cfCacheMisses: number;
  readonly cfCacheBypass: number;
  readonly cfCacheStatusUnavailable: number;
  readonly totalRequestsAvoidedLocally: number;
  readonly confirmedOriginRequestsAvoided: number;
}

export interface ReadSavingsBreakdown {
  readonly batching: number;
  readonly coalescing: number;
  readonly localCache: number;
  readonly cfCacheHit: number;
}

export interface ReadDiagnosticsEstimatedSavings {
  readonly isEstimate: true;
  readonly originRequestsSaved: number;
  readonly originRequestsEstimatedSent: number;
  readonly originRequestReductionRatio: number;
  readonly networkRequestsSaved: number;
  readonly responseBytesAvoided: number;
  readonly breakdown: ReadSavingsBreakdown;
  readonly costPerMillionRequestsCents: number | null;
  readonly estimatedCostSavedCents: number | null;
  readonly basis: string;
}

export interface ReadDiagnosticsSnapshot {
  readonly startedAt: number;
  readonly capturedAt: number;
  readonly counts: ReadDiagnosticsCounts;
  readonly estimatedSavings: ReadDiagnosticsEstimatedSavings;
}

export function parseCfCacheStatus(raw: string | null): CfCacheStatus | null {
  if (raw === null) {
    return null;
  }
  const normalized = raw.trim().toUpperCase();
  if (normalized === '') {
    return null;
  }
  switch (normalized) {
    case 'HIT':
    case 'MISS':
    case 'EXPIRED':
    case 'STALE':
    case 'BYPASS':
    case 'REVALIDATED':
    case 'UPDATING':
    case 'DYNAMIC':
    case 'NONE':
      return normalized;
    default:
      return 'UNKNOWN';
  }
}

function resolveRate(value: number | null | undefined): number | null {
  if (value === undefined) {
    return DEFAULT_ESTIMATED_COST_PER_MILLION_REQUESTS_CENTS;
  }
  if (value === null || !Number.isFinite(value) || value < 0) {
    return null;
  }
  return value;
}

export class ReadDiagnostics {
  readonly #rateCents: number | null;
  readonly #onEvent: ((event: ReadDiagnosticEvent) => void) | undefined;
  #startedAt = Date.now();
  #logicalReads = 0;
  #readRequestsSent = 0;
  #batchedReadCalls = 0;
  #batchExecutions = 0;
  #requestsAvoidedByBatching = 0;
  #requestsAvoidedByCoalescing = 0;
  #localCacheHits = 0;
  #localCacheStaleHits = 0;
  #localCacheRevalidations = 0;
  #localCacheNotModified = 0;
  #localCacheMisses = 0;
  #localCacheWrites = 0;
  #localCacheInvalidations = 0;
  #localCacheAuthPurges = 0;
  #cfCacheHits = 0;
  #cfCacheStale = 0;
  #cfCacheRevalidated = 0;
  #cfCacheMisses = 0;
  #cfCacheBypass = 0;
  #cfCacheStatusUnavailable = 0;
  #responseBytesAvoided = 0;

  constructor(options?: ReadDiagnosticsOptions) {
    this.#rateCents = resolveRate(options?.costPerMillionRequestsCents);
    this.#onEvent = options?.onEvent;
  }

  recordLogicalRead(count = 1): void {
    if (count > 0) {
      this.#logicalReads += count;
    }
  }

  recordReadRequestSent(): void {
    this.#readRequestsSent++;
  }

  recordBatch(collection: string, callers: number, uniqueIds: number, chunks: number): void {
    const coalesced = Math.max(0, callers - uniqueIds);
    const requestsAvoided = Math.max(0, uniqueIds - chunks);
    this.#batchedReadCalls += uniqueIds;
    this.#batchExecutions += chunks;
    this.#requestsAvoidedByBatching += requestsAvoided;
    if (coalesced > 0) {
      this.#requestsAvoidedByCoalescing += coalesced;
    }
    this.#emit({ kind: 'batch', collection, callers, uniqueIds, chunks, requestsAvoided, coalesced });
  }

  recordCoalesced(source: 'batch' | 'in_flight', path: string, count = 1): void {
    if (count <= 0) {
      return;
    }
    this.#requestsAvoidedByCoalescing += count;
    this.#emit({ kind: 'coalesce', source, path, requestsAvoided: count });
  }

  recordCacheHit(path: string, stale: boolean, bytesSaved: number): void {
    this.#localCacheHits++;
    if (stale) {
      this.#localCacheStaleHits++;
    }
    if (bytesSaved > 0) {
      this.#responseBytesAvoided += bytesSaved;
    }
    this.#emit({ kind: 'cache_hit', path, stale, bytesSaved });
  }

  recordCacheRevalidation(path: string, notModified: boolean, bytesSaved: number): void {
    this.#localCacheRevalidations++;
    if (notModified) {
      this.#localCacheNotModified++;
      if (bytesSaved > 0) {
        this.#responseBytesAvoided += bytesSaved;
      }
    }
    this.#emit({ kind: 'cache_revalidate', path, notModified, bytesSaved: notModified ? bytesSaved : 0 });
  }

  recordCacheMiss(path: string): void {
    this.#localCacheMisses++;
    this.#emit({ kind: 'cache_miss', path });
  }

  recordCacheWrite(path: string, bytes: number): void {
    this.#localCacheWrites++;
    this.#emit({ kind: 'cache_write', path, bytes });
  }

  recordCacheInvalidation(scope: string, removed: number): void {
    this.#localCacheInvalidations++;
    this.#emit({ kind: 'cache_invalidate', scope, removed });
  }

  recordCacheAuthPurge(reason: 'revoked' | 'logout' | 'manual', removed: number): void {
    this.#localCacheAuthPurges++;
    this.#emit({ kind: 'cache_auth_purge', reason, removed });
  }

  recordCfResponse(path: string, rawHeader: string | null): void {
    const status = parseCfCacheStatus(rawHeader);
    let confirmedHit = false;
    if (status === null) {
      this.#cfCacheStatusUnavailable++;
    } else if (status === 'HIT') {
      this.#cfCacheHits++;
      confirmedHit = true;
    } else if (status === 'STALE') {
      this.#cfCacheStale++;
    } else if (status === 'REVALIDATED') {
      this.#cfCacheRevalidated++;
    } else if (status === 'MISS' || status === 'EXPIRED') {
      this.#cfCacheMisses++;
    } else if (status === 'BYPASS' || status === 'DYNAMIC') {
      this.#cfCacheBypass++;
    }
    this.#emit({ kind: 'cf_response', path, status, confirmedHit });
  }

  reset(): void {
    this.#startedAt = Date.now();
    this.#logicalReads = 0;
    this.#readRequestsSent = 0;
    this.#batchedReadCalls = 0;
    this.#batchExecutions = 0;
    this.#requestsAvoidedByBatching = 0;
    this.#requestsAvoidedByCoalescing = 0;
    this.#localCacheHits = 0;
    this.#localCacheStaleHits = 0;
    this.#localCacheRevalidations = 0;
    this.#localCacheNotModified = 0;
    this.#localCacheMisses = 0;
    this.#localCacheWrites = 0;
    this.#localCacheInvalidations = 0;
    this.#localCacheAuthPurges = 0;
    this.#cfCacheHits = 0;
    this.#cfCacheStale = 0;
    this.#cfCacheRevalidated = 0;
    this.#cfCacheMisses = 0;
    this.#cfCacheBypass = 0;
    this.#cfCacheStatusUnavailable = 0;
    this.#responseBytesAvoided = 0;
  }

  snapshot(): ReadDiagnosticsSnapshot {
    const totalRequestsAvoidedLocally =
      this.#requestsAvoidedByBatching + this.#requestsAvoidedByCoalescing + this.#localCacheHits;
    const confirmedOriginRequestsAvoided = totalRequestsAvoidedLocally + this.#cfCacheHits;
    const originRequestsEstimatedSent = Math.max(0, this.#readRequestsSent - this.#cfCacheHits);
    const denominator = this.#logicalReads > 0 ? this.#logicalReads : totalRequestsAvoidedLocally + this.#readRequestsSent;
    const originRequestReductionRatio =
      denominator > 0 ? Math.min(1, confirmedOriginRequestsAvoided / denominator) : 0;
    const estimatedCostSavedCents =
      this.#rateCents === null ? null : (confirmedOriginRequestsAvoided * this.#rateCents) / 1_000_000;
    const basis =
      this.#rateCents === null
        ? 'Estimated from confirmed client-side avoidance (batching, coalescing, local cache hits) and confirmed cf-cache-status: HIT responses; cost rate not configured.'
        : `Estimated from confirmed client-side avoidance (batching, coalescing, local cache hits) and confirmed cf-cache-status: HIT responses at ${this.#rateCents} cents per 1,000,000 database operations; actual billing depends on plan allowances and unexposed CORS cf-cache-status headers are never counted as hits.`;

    return {
      startedAt: this.#startedAt,
      capturedAt: Date.now(),
      counts: {
        logicalReads: this.#logicalReads,
        readRequestsSent: this.#readRequestsSent,
        batchedReadCalls: this.#batchedReadCalls,
        batchExecutions: this.#batchExecutions,
        requestsAvoidedByBatching: this.#requestsAvoidedByBatching,
        requestsAvoidedByCoalescing: this.#requestsAvoidedByCoalescing,
        localCacheHits: this.#localCacheHits,
        localCacheStaleHits: this.#localCacheStaleHits,
        localCacheRevalidations: this.#localCacheRevalidations,
        localCacheNotModified: this.#localCacheNotModified,
        localCacheMisses: this.#localCacheMisses,
        localCacheWrites: this.#localCacheWrites,
        localCacheInvalidations: this.#localCacheInvalidations,
        localCacheAuthPurges: this.#localCacheAuthPurges,
        cfCacheHits: this.#cfCacheHits,
        cfCacheStale: this.#cfCacheStale,
        cfCacheRevalidated: this.#cfCacheRevalidated,
        cfCacheMisses: this.#cfCacheMisses,
        cfCacheBypass: this.#cfCacheBypass,
        cfCacheStatusUnavailable: this.#cfCacheStatusUnavailable,
        totalRequestsAvoidedLocally,
        confirmedOriginRequestsAvoided,
      },
      estimatedSavings: {
        isEstimate: true,
        originRequestsSaved: confirmedOriginRequestsAvoided,
        originRequestsEstimatedSent,
        originRequestReductionRatio,
        networkRequestsSaved: totalRequestsAvoidedLocally,
        responseBytesAvoided: this.#responseBytesAvoided,
        breakdown: {
          batching: this.#requestsAvoidedByBatching,
          coalescing: this.#requestsAvoidedByCoalescing,
          localCache: this.#localCacheHits,
          cfCacheHit: this.#cfCacheHits,
        },
        costPerMillionRequestsCents: this.#rateCents,
        estimatedCostSavedCents,
        basis,
      },
    };
  }

  #emit(event: ReadDiagnosticEvent): void {
    if (this.#onEvent === undefined) {
      return;
    }
    try {
      this.#onEvent(event);
    } catch {
      return;
    }
  }
}
