import type { ApiKeyScope, DiscoveryCapabilities } from './types-account.js';
import type { TenantDatabaseBinding } from './types-tenancy.js';

export type JsonPrimitive = string | number | boolean | null;

export type JsonValue = JsonPrimitive | JsonValue[] | { [key: string]: JsonValue };

export type JsonObject = { [key: string]: JsonValue };

export type WireCollectionMode = 'Schemaless' | 'Schema' | 'Hybrid';

export type WireFieldType = 'Text' | 'Whole' | 'Real' | 'Bool' | 'DateTime' | 'Json' | 'Ref';

export type WireOnDeleteAction = 'Restrict' | 'Cascade' | 'SetNull';

export type WireFilterOperator =
  | 'Eq'
  | 'Neq'
  | 'Gt'
  | 'Gte'
  | 'Lt'
  | 'Lte'
  | 'In'
  | 'Contains'
  | 'StartsWith'
  | 'EndsWith'
  | 'IsNull'
  | 'And'
  | 'Or'
  | 'Not'
  | 'Relation'
  | 'NotIn'
  | 'IContains'
  | 'ArrayContains'
  | 'Exists';

export type WireSortDirection = 'Asc' | 'Desc';

export type WireAggregateFunction = 'Count' | 'Sum' | 'Avg' | 'Min' | 'Max';

export type WireTransactionOpKind = 'Create' | 'Update' | 'Upsert' | 'Delete';

export interface ApiError {
  readonly code: string;
  readonly message: string;
  readonly requestId?: string;
}

export interface HealthResponse {
  readonly status: string;
  readonly region: string;
  readonly node: string;
}

export type RegionStatus = 'healthy' | 'unreachable' | 'pending';

export interface ReplicationTransport {
  readonly roundTripP50Ms: number;
  readonly roundTripP95Ms: number;
  readonly samples: number;
  readonly windowSeconds: number;
  readonly clockOffsetMs?: number | null;
}

export interface ReplicationLag {
  readonly p50Ms: number;
  readonly p95Ms: number;
  readonly lastMs: number;
  readonly samples: number;
  readonly windowSeconds: number;
  readonly behindMs?: number | null;
  readonly transport?: ReplicationTransport | null;
}

export interface RegionPeer {
  readonly region: string;
  readonly name: string;
  readonly url: string;
  readonly status: RegionStatus | (string & {});
  readonly replication?: ReplicationLag | null;
}

export interface DiscoveryEndpoints {
  readonly auth: string;
  readonly oAuth: string;
  readonly oidcConfiguration: string;
  readonly openidConfiguration?: string;
  readonly jwks: string;
  readonly projects: string;
  readonly billing: string;
  readonly discovery: string;
  readonly regions: string;
  readonly docs: string;
  readonly openApi: string;
}

export interface OpenIdConfiguration {
  readonly issuer: string;
  readonly authorization_endpoint: string;
  readonly token_endpoint: string;
  readonly userinfo_endpoint: string;
  readonly jwks_uri: string;
  readonly response_types_supported: readonly string[];
  readonly subject_types_supported: readonly string[];
  readonly id_token_signing_alg_values_supported: readonly string[];
  readonly scopes_supported: readonly string[];
  readonly token_endpoint_auth_methods_supported: readonly string[];
  readonly grant_types_supported: readonly string[];
  readonly code_challenge_methods_supported: readonly string[];
  readonly claims_supported: readonly string[];
  readonly revocation_endpoint?: string;
  readonly revocation_endpoint_auth_methods_supported?: readonly string[];
}

export interface JsonWebKey {
  readonly kty: string;
  readonly use: string;
  readonly alg: string;
  readonly kid: string;
  readonly n: string;
  readonly e: string;
}

export interface JsonWebKeySet {
  readonly keys: readonly JsonWebKey[];
}

export interface DiscoveryResponse {
  readonly service: string;
  readonly region: string;
  readonly node: string;
  readonly publicUrl: string;
  readonly regions: readonly RegionPeer[];
  readonly endpoints: DiscoveryEndpoints;
  readonly capabilities: DiscoveryCapabilities;
  readonly warnings?: readonly string[];
}

export interface RegisterRequest {
  readonly email: string;
  readonly password: string;
  readonly name: string;
}

export interface LoginRequest {
  readonly email: string;
  readonly password: string;
}

export interface UserInfo {
  readonly id: string;
  readonly email: string;
  readonly name: string;
  readonly createdAt: string;
  readonly emailVerified?: boolean;
}

export interface AuthResponse {
  readonly token: string;
  readonly user: UserInfo;
  readonly mfaRequired?: false;
  readonly challengeToken?: never;
}

export interface LogoutResponse {
  readonly signedOut: boolean;
}

export interface ProjectInfo {
  readonly id: string;
  readonly name: string;
  readonly ownerId: string;
  readonly createdAt: string;
  readonly role?: 'owner' | 'admin' | 'member' | 'viewer';
}

export interface ApiKeyInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly prefix: string;
  readonly createdAt: string;
  readonly scopes?: readonly ApiKeyScope[];
  readonly expiresAt?: string;
  readonly lastUsedAt?: string;
}

export interface CreatedApiKeyResponse {
  readonly key: ApiKeyInfo;
  readonly secret: string;
}

export interface DatabaseInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly createdAt: string;
  readonly isPlatform?: boolean;
  readonly regions?: readonly string[];
  readonly tenant?: TenantDatabaseBinding | null;
}

export interface BucketInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly createdAt: string;
}

export interface ObjectInfo {
  readonly id: string;
  readonly bucketId: string;
  readonly key: string;
  readonly contentType: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly updatedAt: string;
}

export interface DeletedResponse {
  readonly id: string;
  readonly deleted: boolean;
}

export interface CreateOAuthClientRequest {
  readonly name: string;
  readonly redirectUris: readonly string[];
  readonly scopes?: string;
  readonly isPublic?: boolean;
}

export interface OAuthClientInfo {
  readonly id: string;
  readonly projectId: string;
  readonly clientId: string;
  readonly name: string;
  readonly redirectUris: readonly string[];
  readonly scopes: string;
  readonly isPublic: boolean;
  readonly createdAt: string;
}

export interface CreatedOAuthClientResponse {
  readonly client: OAuthClientInfo;
  readonly clientSecret?: string | null;
}

export interface ListResponse<T> {
  readonly items: readonly T[];
}

export interface FieldDefinition {
  readonly name: string;
  readonly type: WireFieldType;
  readonly required?: boolean;
  readonly unique?: boolean;
  readonly refCollection?: string;
  readonly onDelete?: WireOnDeleteAction;
  readonly defaultValue?: string;
  readonly searchable?: boolean;
  readonly min?: number;
  readonly max?: number;
  readonly minLength?: number;
  readonly maxLength?: number;
  readonly allowedValues?: readonly string[];
}

export interface RelationDefinition {
  readonly name: string;
  readonly targetCollection: string;
  readonly localField: string;
  readonly targetField?: string;
  readonly many?: boolean;
}

export interface IndexDefinition {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique?: boolean;
}

export interface CollectionDefinition {
  readonly name: string;
  readonly mode: WireCollectionMode;
  readonly fields: readonly FieldDefinition[];
  readonly indexes: readonly IndexDefinition[];
  readonly relations: readonly RelationDefinition[];
}

export interface CreateCollectionRequest {
  readonly name: string;
  readonly mode?: WireCollectionMode;
  readonly fields?: readonly FieldDefinition[];
  readonly indexes?: readonly IndexDefinition[];
  readonly relations?: readonly RelationDefinition[];
}

export interface AddFieldRequest {
  readonly field: FieldDefinition;
}

export interface AddRelationRequest {
  readonly relation: RelationDefinition;
}

export interface CreateIndexRequest {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique?: boolean;
}

export interface FilterNode {
  readonly op: WireFilterOperator;
  readonly field?: string;
  readonly fields?: readonly string[];
  readonly value?: JsonValue;
  readonly children?: readonly FilterNode[];
  readonly relationName?: string;
  readonly relationFilter?: FilterNode;
}

export interface SortSpec {
  readonly field: string;
  readonly direction?: WireSortDirection;
}

export interface IncludeSpec {
  readonly relation: string;
  readonly as?: string;
  readonly where?: FilterNode;
  readonly sort?: readonly SortSpec[];
  readonly limit?: number;
  readonly include?: readonly IncludeSpec[];
}

export interface QueryRequest {
  readonly where?: FilterNode;
  readonly sort?: readonly SortSpec[];
  readonly include?: readonly IncludeSpec[];
  readonly select?: readonly string[];
  readonly limit?: number;
  readonly offset?: number;
  readonly cursor?: string;
  readonly includeTotal?: boolean;
}

export interface AggregateMetric {
  readonly as: string;
  readonly function: WireAggregateFunction;
  readonly field?: string;
}

export interface AggregateRequest {
  readonly where?: FilterNode;
  readonly groupBy?: readonly string[];
  readonly metrics?: readonly AggregateMetric[];
  readonly explain?: boolean;
  readonly numbers?: 'Json' | 'Text';
}

export interface QueryPlan {
  readonly access: 'scan' | 'indexScan' | 'indexSearch' | 'id';
  readonly index: string | null;
  readonly covering: boolean;
  readonly sorted: boolean;
  readonly warning: string | null;
  readonly summary: string;
}

export interface SearchRequest {
  readonly query: string;
  readonly limit?: number;
  readonly offset?: number;
  readonly where?: FilterNode;
  readonly include?: readonly IncludeSpec[];
  readonly select?: readonly string[];
  readonly includeTotal?: boolean;
}

export interface TransactionOperation {
  readonly op: WireTransactionOpKind;
  readonly collection: string;
  readonly id?: string;
  readonly data?: unknown;
}

export interface TransactionRequest {
  readonly operations: readonly TransactionOperation[];
}

export interface StoredDocument<T = Record<string, unknown>> {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: T;
}

export interface BulkInsertResponse<T = Record<string, unknown>> {
  readonly items: readonly StoredDocument<T>[];
  readonly count: number;
}

export interface CountDocumentsResponse {
  readonly count: number;
}

export interface QueryResponse<T = Record<string, unknown>> {
  readonly items: readonly StoredDocument<T>[];
  readonly total: number;
  readonly limit: number;
  readonly offset: number;
  readonly nextCursor?: string;
}

export type AggregateRow<K extends string = string> = string extends K
  ? Readonly<Record<string, JsonValue>>
  : { readonly [P in K]: JsonValue };

export interface AggregateResponse<K extends string = string> {
  readonly rows: readonly AggregateRow<K>[];
  readonly numbers?: 'Text';
  readonly plan?: QueryPlan;
}

export interface TransactionResultItem {
  readonly op: WireTransactionOpKind;
  readonly collection: string;
  readonly id: string;
  readonly document?: StoredDocument;
}

export interface TransactionResponse {
  readonly results: readonly TransactionResultItem[];
}

export interface PlanLimits {
  readonly maxProjects: number;
  readonly maxDatabasesPerProject: number;
  readonly maxBucketsPerProject: number;
  readonly maxStorageBytes: number;
  readonly maxMonthlyRequests: number;
  readonly maxRegionsPerDatabase?: number | null;
}

export interface FreeReadCdnPolicy {
  readonly maxAgeSeconds: number;
  readonly staleWhileRevalidateSeconds: number;
  readonly readTokenTtlSeconds: number;
}

export interface BillingPlan {
  readonly freeReadCdn?: FreeReadCdnPolicy | null;
  readonly usageBilling?: 'stripe' | 'preview' | 'off' | null;
  readonly perMillionRequestsCents?: number | null;
  readonly perGiBMonthCents?: number | null;
  readonly perExtraGiBMonthCents?: number | null;
  readonly maxAuthorizedStorageBytes?: number | null;
  readonly id: string;
  readonly slug: string;
  readonly name: string;
  readonly monthlyPriceCents: number;
  readonly currency: string;
  readonly stripePriceId?: string | null;
  readonly limits: PlanLimits;
}

export interface BillingSubscription {
  readonly id: string;
  readonly userId: string;
  readonly planSlug: string;
  readonly planName: string;
  readonly status: string;
  readonly stripeCustomerId?: string | null;
  readonly stripeSubscriptionId?: string | null;
  readonly currentPeriodEnd?: string | null;
  readonly cancelAtPeriodEnd: boolean;
  readonly limits: PlanLimits;
  readonly checkoutBlocked?: boolean;
  readonly checkoutBlockedReason?: string | null;
}

export interface CheckoutRequest {
  readonly planSlug: string;
  readonly successUrl: string;
  readonly cancelUrl: string;
}

export interface CheckoutSession {
  readonly sessionId: string;
  readonly url: string;
}

export interface BillingPortalRequest {
  readonly returnUrl: string;
}

export interface BillingPortalSession {
  readonly url: string;
}

export interface ProjectUsage {
  readonly projectId: string;
  readonly period: string;
  readonly planSlug: string;
  readonly databasesCount: number;
  readonly bucketsCount: number;
  readonly objectsCount: number;
  readonly storageBytes: number;
  readonly apiKeysCount: number;
  readonly monthlyRequests: number;
  readonly monthlyRowsRead?: number;
  readonly monthlyRowsWritten?: number;
  readonly monthlyFrames?: number;
  readonly monthlyBytesIn?: number;
  readonly monthlyBytesOut?: number;
  readonly limits: PlanLimits;
  readonly subscriptionStatus: string;
  readonly effectivePlanSlug: string;
  readonly objectBytes: number;
  readonly databaseBytes: number;
  readonly backupBytes: number;
}

export type StorageTier = 'hot' | 'cold';

export interface DatabaseStorageStatus {
  readonly databaseKey: string;
  readonly projectId: string;
  readonly databaseName: string;
  readonly tier: StorageTier | (string & {});
  readonly tieringEnabled: boolean;
  readonly localBytes: number;
  readonly lastSeq: number;
  readonly maxHlc: number;
  readonly rawBytes: number;
  readonly compressedBytes: number;
  readonly rawSha256?: string | null;
  readonly s3Key?: string | null;
  readonly lastEvictedAt?: string | null;
  readonly lastEvictedNode?: string | null;
  readonly restoreEpoch: number;
}

export interface EvictDatabaseResponse {
  readonly databaseKey: string;
  readonly databaseName: string;
  readonly tier: StorageTier | (string & {});
  readonly s3Key: string;
  readonly lastSeq: number;
  readonly maxHlc: number;
  readonly rawBytes: number;
  readonly compressedBytes: number;
  readonly rawSha256: string;
  readonly compressedSha256: string;
  readonly restoreEpoch: number;
  readonly evictedAt: string;
}

export type BackupStatus = 'completed' | 'failed';

export interface CreateBackupRequest {
  readonly label?: string;
}

export interface BackupInfo {
  readonly format: 'full' | 'incremental' | (string & {});
  readonly chainDepth: number;
  readonly baseBackupId?: string | null;
  readonly parentBackupId?: string | null;
  readonly id: string;
  readonly projectId: string;
  readonly databaseName: string;
  readonly databaseKey: string;
  readonly status: BackupStatus | (string & {});
  readonly storageBackend: 's3' | 'local' | (string & {});
  readonly objectKey: string;
  readonly rawBytes: number;
  readonly compressedBytes: number;
  readonly rawSha256?: string | null;
  readonly compressedSha256?: string | null;
  readonly lastSeq: number;
  readonly maxHlc: number;
  readonly createdByNode: string;
  readonly label?: string | null;
  readonly createdAt: string;
}

export interface BackupSchedule {
  readonly enabled: boolean;
  readonly intervalHours: number;
  readonly retentionCount: number;
  readonly retentionDays: number;
  readonly dayOfWeek?: string | null;
  readonly hourUtc?: number | null;
}

export interface BackupList {
  readonly items: readonly BackupInfo[];
  readonly schedule?: BackupSchedule | null;
}

export interface RestoreBackupResponse {
  readonly backupId: string;
  readonly databaseName: string;
  readonly databaseKey: string;
  readonly restoreEpoch: number;
  readonly lastSeq: number;
  readonly maxHlc: number;
  readonly rawBytes: number;
  readonly rawSha256: string;
  readonly restoredByNode: string;
  readonly restoredAt: string;
}

export interface BackupDeletedResponse {
  readonly id: string;
  readonly deleted: boolean;
}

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

export interface CreateWebhookRequest {
  readonly url: string;
  readonly events: readonly string[];
  readonly description?: string;
  readonly enabled?: boolean;
  readonly database?: string;
}

export interface UpdateWebhookRequest {
  readonly url?: string;
  readonly events?: readonly string[];
  readonly enabled?: boolean;
  readonly description?: string;
}

export interface WebhookInfo {
  readonly id: string;
  readonly projectId: string;
  readonly url: string;
  readonly secretPrefix: string;
  readonly events: readonly string[];
  readonly enabled: boolean;
  readonly description?: string | null;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly database?: string | null;
}

export interface CreatedWebhookResponse {
  readonly id: string;
  readonly projectId: string;
  readonly url: string;
  readonly secret: string;
  readonly secretPrefix: string;
  readonly events: readonly string[];
  readonly enabled: boolean;
  readonly description?: string | null;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly database?: string | null;
}

export interface WebhookDeliveryInfo {
  readonly id: string;
  readonly webhookId: string;
  readonly projectId: string;
  readonly eventId: string;
  readonly eventType: string;
  readonly status: string;
  readonly attemptCount: number;
  readonly maxAttempts: number;
  readonly lastStatusCode?: number | null;
  readonly lastError?: string | null;
  readonly lastDurationMs?: number | null;
  readonly nextAttemptAt?: string | null;
  readonly deliveredAt?: string | null;
  readonly createdAt: string;
}

export interface WebhookDeletedResponse {
  readonly id: string;
  readonly deleted: boolean;
}

export type ChangeEventType = 'insert' | 'update' | 'delete' | 'overflow';

export interface CollectionChangeEvent<T = Record<string, unknown>> {
  readonly eventId: string;
  readonly seq: number;
  readonly hlc: string;
  readonly opId: string;
  readonly originNode: string;
  readonly eventType: ChangeEventType | (string & {});
  readonly database: string;
  readonly collection: string;
  readonly documentId: string;
  readonly document?: T | null;
  readonly documentOmitted?: string;
  readonly timestamp: string;
  readonly overflowReason?: string;
}
