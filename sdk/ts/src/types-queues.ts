export type QueueMessageState = 'ready' | 'delayed' | 'in_flight' | 'dead';

export type QueuePurgeState = 'ready' | 'delayed' | 'dead';

export interface QueueStats {
  readonly name: string;
  readonly ready: number;
  readonly delayed: number;
  readonly inFlight: number;
  readonly dead: number;
  readonly expiredLeases: number;
  readonly oldestReadyAt?: string | null;
  readonly oldestExpiredLeaseAt?: string | null;
  readonly lastReceivedAt?: string | null;
  readonly maxAttempts: number;
  readonly visibilitySeconds: number;
  readonly enqueued: number;
  readonly acknowledged: number;
  readonly paused?: boolean;
  readonly deduplicationSeconds?: number;
  readonly contentDeduplication?: boolean;
  readonly dropExpired?: boolean;
  readonly maxInFlight?: number | null;
  readonly rateLimit?: QueueRateLimit | null;
  readonly topics?: readonly QueueSubscription[] | null;
  readonly deadReasons?: Readonly<Record<string, number>> | null;
}

export interface QueueRateLimit {
  readonly messages: number;
  readonly seconds?: number;
}

export type TopicFilterValue = string | number | boolean | null;

export interface TopicFilterCondition {
  readonly eq?: TopicFilterValue;
  readonly ne?: TopicFilterValue;
  readonly in?: readonly TopicFilterValue[];
  readonly nin?: readonly TopicFilterValue[];
  readonly gt?: string | number;
  readonly gte?: string | number;
  readonly lt?: string | number;
  readonly lte?: string | number;
  readonly prefix?: string;
  readonly exists?: boolean;
}

export type TopicFilter = { readonly [field: string]: TopicFilterValue | TopicFilterCondition | readonly (TopicFilterValue | TopicFilterCondition)[] };

export interface QueueSubscription {
  readonly topic: string;
  readonly filter?: TopicFilter | null;
}

export interface TopicSubscriber {
  readonly queue: string;
  readonly filter?: TopicFilter | null;
}

export interface QueueTopic {
  readonly topic: string;
  readonly queues: readonly TopicSubscriber[];
}

export interface TopicList {
  readonly topics: readonly QueueTopic[];
}

export interface TopicDelivery {
  readonly queue: string;
  readonly id: string;
  readonly duplicate: boolean;
}

export interface TopicPublished {
  readonly queues: readonly TopicDelivery[];
}

export interface QueueImportResult {
  readonly queues: number;
  readonly messagesImported: number;
  readonly messagesSkipped: number;
  readonly dedupKeysImported: number;
  readonly dedupKeysSkipped: number;
}

export interface QueueList {
  readonly queues: readonly QueueStats[];
  readonly nextCursor?: string | null;
}

export interface QueueConfiguration {
  readonly maxAttempts?: number;
  readonly visibilitySeconds?: number;
  readonly paused?: boolean;
  readonly deduplicationSeconds?: number;
  readonly contentDeduplication?: boolean;
  readonly dropExpired?: boolean;
  readonly maxInFlight?: number;
  readonly rateLimit?: QueueRateLimit;
}

export interface QueueSendOptions {
  readonly delayMs?: number;
  readonly deliverAt?: string | Date;
  readonly deduplicationId?: string;
  readonly onDuplicate?: 'ignore' | 'replace';
  readonly group?: string;
  readonly tenant?: string;
  readonly priority?: number;
  readonly expiresInMs?: number;
}

export interface QueueBatchMessage<T = unknown> extends QueueSendOptions {
  readonly body: T;
}

export interface QueueSendPayload {
  readonly body: unknown;
  readonly delayMs?: number;
  readonly deliverAt?: string;
  readonly deduplicationId?: string;
  readonly onDuplicate?: 'ignore' | 'replace';
  readonly group?: string;
  readonly tenant?: string;
  readonly priority?: number;
  readonly expiresInMs?: number;
}

export interface QueueSent {
  readonly id: string;
  readonly duplicate: boolean;
  readonly replaced?: string;
}

export interface QueueBatchSent {
  readonly messages: readonly QueueSent[];
}

export interface QueueLeaseRef {
  readonly id: string;
  readonly lease: string;
}

export interface QueueDelivery<T = unknown> extends QueueLeaseRef {
  readonly body: T;
  readonly group?: string | null;
  readonly tenant?: string | null;
  readonly attempt: number;
  readonly enqueuedAt: string;
  readonly expiresAt: string;
}

export interface QueueReceiveResponse<T = unknown> {
  readonly messages: readonly QueueDelivery<T>[];
}

export interface QueueMutation {
  readonly id: string;
  readonly expiresAt?: string | null;
}

export interface QueueReleaseResponse {
  readonly released: number;
  readonly lost: readonly string[];
}

export interface QueueAckBatchResponse {
  readonly acknowledged: number;
  readonly lost: readonly string[];
}

export interface QueueMessageInfo<T = unknown> {
  readonly id: string;
  readonly body: T;
  readonly state: QueueMessageState;
  readonly group?: string | null;
  readonly tenant?: string | null;
  readonly attempt: number;
  readonly enqueuedAt: string;
  readonly dueAt?: string | null;
  readonly expiresAt?: string | null;
  readonly lastError?: string | null;
  readonly deadReason?: string | null;
}

export interface QueueMessagesResponse<T = unknown> {
  readonly messages: readonly QueueMessageInfo<T>[];
  readonly nextCursor?: string | null;
}

export type QueueReplayRequest =
  | { readonly id: string }
  | { readonly ids: readonly string[] }
  | { readonly all: true };

export interface QueueReplayResponse {
  readonly replayed: number;
  readonly notFound: readonly string[];
}

export interface QueuePurgeDead {
  readonly olderThanSeconds: number;
  readonly limit?: number;
}

export interface QueuePurgeResponse {
  readonly purged: number;
  readonly more?: boolean;
}

export interface QueueDeletedResponse {
  readonly name: string;
  readonly deleted: boolean;
  readonly deletedMessages: number;
}

export type QueueMetricsRange = '1h' | '24h' | '7d' | '30d';

export type ProjectQueueSort = 'problems' | 'depth' | 'throughput' | 'failures' | 'name';

export interface QueuePercentiles {
  readonly p50Ms?: number | null;
  readonly p95Ms?: number | null;
  readonly p99Ms?: number | null;
  readonly samples: number;
}

export interface QueueMetricTotals {
  readonly sent: number;
  readonly received: number;
  readonly acknowledged: number;
  readonly retried: number;
  readonly leasesExpired: number;
  readonly deadLettered: number;
  readonly replayed: number;
  readonly purged: number;
  readonly bytesSent: number;
  readonly waitMs: QueuePercentiles;
  readonly processMs: QueuePercentiles;
}

export interface QueueMetricsSeriesPoint {
  readonly bucketStart: string;
  readonly sent: number;
  readonly received: number;
  readonly acknowledged: number;
  readonly retried: number;
  readonly leasesExpired: number;
  readonly deadLettered: number;
  readonly replayed: number;
  readonly purged: number;
  readonly bytesSent: number;
  readonly ready: number;
  readonly delayed: number;
  readonly inFlight: number;
  readonly dead: number;
  readonly oldestReadyAgeMs?: number | null;
  readonly lastReceivedAt?: string | null;
  readonly waitMs: QueuePercentiles;
  readonly processMs: QueuePercentiles;
}

export interface QueueRankingItem {
  readonly database: string;
  readonly name: string;
  readonly sent: number;
  readonly acknowledged: number;
  readonly retried: number;
  readonly leasesExpired: number;
  readonly deadLettered: number;
  readonly bytesSent: number;
  readonly waitP95Ms?: number | null;
  readonly processP95Ms?: number | null;
  readonly ready: number;
  readonly dead: number;
}

export interface ProjectQueueEntry {
  readonly database: string;
  readonly name: string;
  readonly ready: number;
  readonly delayed: number;
  readonly inFlight: number;
  readonly dead: number;
  readonly oldestReadyAgeMs?: number | null;
  readonly lastReceivedAt?: string | null;
  readonly sent24h: number;
  readonly received24h: number;
  readonly acknowledged24h: number;
  readonly retried24h: number;
  readonly leasesExpired24h: number;
  readonly deadLettered24h: number;
  readonly replayed24h: number;
  readonly purged24h: number;
  readonly bytesSent24h: number;
  readonly waitP95Ms?: number | null;
  readonly processP95Ms?: number | null;
  readonly observedAt: string;
  readonly sentHourly24h?: readonly number[] | null;
}

export interface ProjectQueueOther {
  readonly sent24h: number;
  readonly acknowledged24h: number;
  readonly deadLettered24h: number;
  readonly ready: number;
  readonly delayed: number;
  readonly inFlight: number;
  readonly dead: number;
}

export interface QueueMetricsCoverage {
  readonly since?: string | null;
  readonly bucketsObserved?: number;
  readonly bucketsExpected?: number;
}

export interface ProjectQueuesResponse {
  readonly projectId: string;
  readonly queues: readonly ProjectQueueEntry[];
  readonly nextCursor?: string | null;
  readonly observedAt?: string | null;
  readonly coverage?: QueueMetricsCoverage | null;
  readonly other?: ProjectQueueOther | null;
}

export interface ProjectQueueMetricsResponse {
  readonly projectId: string;
  readonly range: string;
  readonly database?: string | null;
  readonly observedAt?: string | null;
  readonly totals: QueueMetricTotals;
  readonly previousTotals: QueueMetricTotals;
  readonly series: readonly QueueMetricsSeriesPoint[];
  readonly topByVolume: readonly QueueRankingItem[];
  readonly topByFailures: readonly QueueRankingItem[];
  readonly topByWaitingTime: readonly QueueRankingItem[];
  readonly coverage?: QueueMetricsCoverage | null;
}

export interface QueueMetricsResponse {
  readonly projectId: string;
  readonly database: string;
  readonly queue: string;
  readonly range: string;
  readonly observedAt?: string | null;
  readonly totals: QueueMetricTotals;
  readonly previousTotals: QueueMetricTotals;
  readonly series: readonly QueueMetricsSeriesPoint[];
  readonly coverage?: QueueMetricsCoverage | null;
}

export interface QueueErrorGroup {
  readonly signature: string;
  readonly count: number;
  readonly firstSeenAt: string;
  readonly lastSeenAt: string;
  readonly exampleMessageId: string;
  readonly exampleError?: string | null;
}

export interface QueueErrorsResponse {
  readonly projectId: string;
  readonly database: string;
  readonly queue: string;
  readonly scanned: number;
  readonly truncated: boolean;
  readonly groups: readonly QueueErrorGroup[];
}

export interface ChannelStats {
  readonly name: string;
  readonly subscribers: number;
  readonly present: number;
  readonly published: number;
}

export interface ChannelList {
  readonly channels: readonly ChannelStats[];
}

export interface ChannelPublished {
  readonly published: boolean;
}

export interface PresenceMember<T = unknown> {
  readonly id: string;
  readonly data: T;
}

export type ChannelClientOp = 'subscribe' | 'unsubscribe' | 'broadcast' | 'track' | 'untrack';

export type ChannelServerOp = 'subscribed' | 'unsubscribed' | 'broadcast' | 'presence' | 'error';

export interface ChannelClientFrame {
  readonly op: ChannelClientOp;
  readonly channel: string;
  readonly event?: string;
  readonly data?: unknown;
}

export interface ChannelServerFrame {
  readonly op: ChannelServerOp;
  readonly channel: string;
  readonly event?: string;
  readonly data?: unknown;
  readonly code?: string;
  readonly message?: string;
}

export interface ChannelBroadcast<T = unknown> {
  readonly channel: string;
  readonly event: string;
  readonly data: T;
}
